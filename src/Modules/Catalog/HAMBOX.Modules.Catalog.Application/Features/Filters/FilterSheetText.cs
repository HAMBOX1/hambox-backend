using System.Security.Cryptography;
using System.Text;
using HAMBOX.Modules.Catalog.Domain.Filters;

namespace HAMBOX.Modules.Catalog.Application.Features.Filters;

/// <summary>Words a cell can hold instead of values.</summary>
internal static class FilterSheetWords
{
    /// <summary>No values at all: for a variant, its own empty answer.</summary>
    public const string None = "(none)";

    /// <summary>A variant takes its product's values again.</summary>
    public const string Inherit = "(inherit)";

    public static bool IsNone(string cell) => cell.Trim().Equals(None, StringComparison.OrdinalIgnoreCase);

    public static bool IsInherit(string cell) => cell.Trim().Equals(Inherit, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Finds the filter a column means and the value a text means. What is written exactly wins; a looser reading counts only when it
/// points to one thing, so "1-5" is never taken for "15" nor "$10" for "€10".
/// </summary>
internal static class SheetText
{
    public static string Norm(string value) => new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>The filters a column heading (or a filter name) can mean: one is a match, several are ambiguous.</summary>
    public static List<FilterDefinition> Filters(IReadOnlyCollection<FilterDefinition> all, string text)
    {
        text = text.Trim();
        var exact = all.Where(d => d.Key == text).ToList();
        if (exact.Count > 0)
        {
            return exact;
        }

        var named = all.Where(d => Same(d.Key, text) || Same(d.NameEn, text) || Same(d.NameAr, text)).ToList();
        return named.Count > 0 || Norm(text).Length == 0 ? named
            : all.Where(d => Norm(d.Key) == Norm(text) || Norm(d.NameEn) == Norm(text) || (d.NameAr is not null && Norm(d.NameAr) == Norm(text))).ToList();
    }

    /// <summary>The values of a filter a text can mean: one is a match, several are ambiguous.</summary>
    public static List<FilterValue> Values(FilterDefinition filter, string text)
    {
        text = text.Trim();
        var exact = filter.Values.Where(v => Same(v.Value, text)).ToList();
        if (exact.Count > 0)
        {
            return exact;
        }

        var labelled = filter.Values.Where(v => Same(v.LabelEn, text) || Same(v.LabelAr, text)).ToList();
        if (labelled.Count > 0)
        {
            return labelled;
        }

        var loose = filter.Values.Where(v => new[] { v.Value, v.LabelEn, v.LabelAr }.Any(t => t is not null && Loose(t) == Loose(text))).ToList();
        return loose.Count > 0 || !Plain(text) ? loose
            : filter.Values.Where(v => new[] { v.Value, v.LabelEn, v.LabelAr }.Any(t => t is not null && Plain(t) && Norm(t) == Norm(text))).ToList();
    }

    /// <summary>
    /// The values a cell lists, separated by | ; or a new line, and by commas too unless the text with the comma is itself a value.
    /// </summary>
    public static List<string> Split(FilterDefinition filter, string cell)
    {
        const StringSplitOptions Tidy = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        return (Values(filter, cell).Count > 0 ? [cell.Trim()] : cell.Split(['|', ';', '\n'], Tidy))
            .SelectMany(part => Values(filter, part).Count > 0 ? [part] : part.Split(',', Tidy))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The text without case, and with spaces, dashes and underscores alike. Every other sign keeps its meaning.</summary>
    public static string Loose(string text) =>
        string.Join('-', text.ToLowerInvariant().Split([' ', '-', '_', '\u00a0', '\t'], StringSplitOptions.RemoveEmptyEntries));

    public static string Fingerprint(IEnumerable<string> changes) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', changes))));

    private static bool Same(string? a, string b) => a is not null && a.Trim().Equals(b, StringComparison.OrdinalIgnoreCase);

    private static bool Plain(string text) => text.All(c => char.IsLetter(c) || c is ' ' or '-' or '_');
}
