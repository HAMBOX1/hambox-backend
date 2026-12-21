using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>Every option group and option during an import, the saved ones and the ones the file adds, found by name.</summary>
internal sealed class ImportOptionBook
{
    private readonly Dictionary<Guid, ProductOptionGroup> _groups = [];
    private readonly Dictionary<Guid, ProductOption> _options = [];
    private readonly Dictionary<(Guid Product, string Key), List<ProductOptionGroup>> _groupsByKey = [];
    private readonly Dictionary<Guid, List<ProductOptionGroup>> _groupsByProduct = [];
    private readonly Dictionary<(Guid Group, string Value), ProductOption> _optionsByValue = [];
    private readonly Dictionary<Guid, int> _nextGroupOrder = [];
    private readonly Dictionary<Guid, int> _nextOptionOrder = [];

    public static async Task<ImportOptionBook> LoadAsync(CatalogDbContext db, CancellationToken cancellationToken)
    {
        var book = new ImportOptionBook();
        foreach (var group in await db.ProductOptionGroups.AsNoTracking().ToListAsync(cancellationToken))
        {
            book.Add(group);
        }

        foreach (var option in await db.ProductOptions.AsNoTracking().ToListAsync(cancellationToken))
        {
            book.Add(option);
        }

        return book;
    }

    public void Add(ProductOptionGroup group)
    {
        _groups[group.Id] = group;
        var key = (group.ProductId, Fold(group.Key));
        if (!_groupsByKey.TryGetValue(key, out var named))
        {
            _groupsByKey[key] = named = [];
        }

        named.Add(group);
        if (!_groupsByProduct.TryGetValue(group.ProductId, out var own))
        {
            _groupsByProduct[group.ProductId] = own = [];
        }

        own.Add(group);
        _nextGroupOrder[group.ProductId] = Math.Max(NextGroupOrder(group.ProductId), group.SortOrder + 1);
    }

    public void Add(ProductOption option)
    {
        _options[option.Id] = option;
        _optionsByValue[(option.OptionGroupId, Fold(option.Value))] = option;
        _nextOptionOrder[option.OptionGroupId] = Math.Max(NextOptionOrder(option.OptionGroupId), option.SortOrder + 1);
    }

    public ProductOptionGroup? Group(Guid id) => _groups.GetValueOrDefault(id);

    public ProductOption? Option(Guid id) => _options.GetValueOrDefault(id);

    public IReadOnlyList<ProductOptionGroup> Groups(Guid product, string key) =>
        _groupsByKey.TryGetValue((product, Fold(key)), out var named) ? named : [];

    public ProductOptionGroup? FindGroup(Guid product, string key, Guid? parentOption) =>
        Groups(product, key).FirstOrDefault(g => g.ParentOptionId == parentOption);

    public ProductOption? OptionIn(Guid group, string value) => _optionsByValue.GetValueOrDefault((group, Fold(value)));

    public Guid? FindOption(Guid product, string group, string value) =>
        Groups(product, group).Select(g => OptionIn(g.Id, value)?.Id).FirstOrDefault(id => id is not null);

    public List<(string Group, string Value)> PairsOf(IEnumerable<Guid> optionIds) =>
        optionIds.Where(_options.ContainsKey)
            .Select(id => (Fold(_groups[_options[id].OptionGroupId].Key), _options[id].Value))
            .ToList();

    public IEnumerable<(string Group, string Value)> PairsWithValue(Guid product, string value) =>
        _groupsByProduct.GetValueOrDefault(product, [])
            .Where(g => OptionIn(g.Id, value) is not null)
            .Select(g => (g.Key, value))
            .Distinct();

    public int NextGroupOrder(Guid product) => _nextGroupOrder.GetValueOrDefault(product);

    public int NextOptionOrder(Guid group) => _nextOptionOrder.GetValueOrDefault(group);

    private static string Fold(string value) => value.Trim().ToUpperInvariant();
}
