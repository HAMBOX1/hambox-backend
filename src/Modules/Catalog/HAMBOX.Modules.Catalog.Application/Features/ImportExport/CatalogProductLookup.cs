namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// Finds a product from what a sheet calls it: its parent SKU, its full id, or the short <c>P-1A2B3C4D</c> code (the first eight
/// characters of the id) that exports write for a product without a parent SKU of its own.
/// </summary>
public sealed class CatalogProductLookup
{
    private readonly Dictionary<string, Guid> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ambiguous = new(StringComparer.OrdinalIgnoreCase);

    public CatalogProductLookup(IEnumerable<(Guid Id, string? ParentSku)> products)
    {
        var all = products.ToList();
        foreach (var (id, _) in all)
        {
            _byKey[id.ToString()] = id;
            var code = ShortCode(id);
            if (!_byKey.TryAdd(code, id))
            {
                _ambiguous.Add(code);
            }
        }

        foreach (var code in _ambiguous)
        {
            _byKey.Remove(code);
        }

        // A product's own SKU wins over another product's short code.
        foreach (var (id, sku) in all.Where(p => !string.IsNullOrWhiteSpace(p.ParentSku)))
        {
            _byKey[sku!] = id;
        }
    }

    public static string ShortCode(Guid id) => $"P-{id.ToString("N")[..8].ToUpperInvariant()}";

    public Guid? Find(string? key) =>
        !string.IsNullOrWhiteSpace(key) && _byKey.TryGetValue(key.Trim(), out var id) ? id : null;

    public bool IsAmbiguous(string? key) => key is not null && _ambiguous.Contains(key.Trim()) && !_byKey.ContainsKey(key.Trim());
}
