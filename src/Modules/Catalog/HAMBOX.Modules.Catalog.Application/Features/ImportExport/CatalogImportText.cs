using System.Net;
using HAMBOX.Modules.Catalog.Application.Services;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>How a sheet's text is stored and compared; validation and execution both use it, so "unchanged" means the same to both.</summary>
public static class CatalogImportText
{
    /// <summary>A sheet cell is plain text, or HTML written by our own export: either way what is stored is sanitized HTML.</summary>
    public static string ToHtml(string text) =>
        text.TrimStart().StartsWith('<')
            ? ProductOptionDescriptionSanitizer.Sanitize(text) ?? string.Empty
            : $"<p>{WebUtility.HtmlEncode(text)}</p>";

    /// <summary>Excel trims nothing but rewrites line ends, and our reader trims cells, so neither counts as a difference.</summary>
    public static bool Same(string? stored, string? sheet) => Normalize(stored) == Normalize(sheet);

    public static bool SameHtml(string? stored, string sheet) => Normalize(stored) == Normalize(sheet) || Normalize(stored) == Normalize(ToHtml(sheet));

    private static string Normalize(string? value) => (value ?? string.Empty).Replace("\r\n", "\n").Trim();

    /// <summary>A yes/no cell; null when it is blank or anything else.</summary>
    public static bool? YesNo(string value) => value.Trim().ToLowerInvariant() switch
    {
        "yes" or "y" or "true" or "1" or "نعم" => true,
        "no" or "n" or "false" or "0" or "لا" => false,
        _ => null,
    };

    public static bool Names(IReadOnlyList<string>? fields, params string[] names) =>
        (fields ?? []).Any(f => names.Contains(f.Trim(), StringComparer.OrdinalIgnoreCase));
}
