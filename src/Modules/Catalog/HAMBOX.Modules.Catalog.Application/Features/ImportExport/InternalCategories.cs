using System.Text.RegularExpressions;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// How a file names an internal category (a "collection" in the code). Two of them may share a name under different parents, so
/// each also has a short key made from its id, and is written by its name only where that name means one category.
/// </summary>
public sealed class InternalCategoryIndex
{
    private static readonly char[] ListSeparators = [';', '|', ','];
    private readonly Dictionary<Guid, (string Name, Guid? ParentId)> _all;
    private readonly ILookup<string, Guid> _byName;
    private readonly ILookup<string, Guid> _byPath;
    private readonly Dictionary<string, Guid> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _keyOf = [];

    public InternalCategoryIndex(IEnumerable<(Guid Id, string Name, Guid? ParentId)> all)
    {
        _all = all.ToDictionary(c => c.Id, c => (c.Name, c.ParentId));
        _byName = _all.ToLookup(c => c.Value.Name.Trim(), c => c.Key, StringComparer.OrdinalIgnoreCase);
        _byPath = _all.Keys.ToLookup(Path, StringComparer.OrdinalIgnoreCase);
        foreach (var sharing in _all.Keys.GroupBy(id => id.ToString("N")[..8]))
        {
            foreach (var id in sharing)
            {
                var key = $"INT-{(sharing.Count() == 1 ? sharing.Key : id.ToString("N")).ToUpperInvariant()}";
                _keyOf[id] = key;
                _byKey[key] = id;
            }
        }
    }

    public IEnumerable<Guid> Ids => _all.Keys;

    public string Name(Guid id) => _all[id].Name;

    public Guid? Parent(Guid id) => _all[id].ParentId is { } parent && _all.ContainsKey(parent) ? parent : null;

    public string Key(Guid id) => _keyOf[id];

    /// <summary>The most readable text that means this category and no other: its name, else its path, else its key.</summary>
    public string Ref(Guid id)
    {
        var name = Name(id).Trim();
        if (_byName[name].Count() == 1 && name.IndexOfAny(ListSeparators) < 0 && !name.Contains('>') && !_byKey.ContainsKey(name))
        {
            return name;
        }

        var path = Path(id);
        return Parent(id) is not null && _byPath[path].Count() == 1 && path.IndexOfAny(ListSeparators) < 0 ? path : Key(id);
    }

    public Guid? FindKey(string text) => _byKey.TryGetValue(text, out var id) ? id : null;

    public IEnumerable<Guid> FindName(string text) => _byName[text];

    public IEnumerable<Guid> FindPath(string text) => _byPath[NormalizePath(text)];

    public static string NormalizePath(string text) => string.Join(" > ", text.Split('>', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private string Path(Guid id)
    {
        var names = new List<string>();
        var seen = new HashSet<Guid>();
        for (Guid? current = id; current is { } at && seen.Add(at); current = Parent(at))
        {
            names.Insert(0, Name(at).Trim());
        }

        return string.Join(" > ", names);
    }
}

/// <summary>Matches a file's internal-category rows, and the names other rows use, to the stored ones or to rows of the same file.</summary>
internal sealed class InternalCategoryMatcher
{
    /// <summary>A stored category, or (when it is new) the file row that will create it.</summary>
    public readonly record struct Node(Guid? Id, int Row);

    private readonly InternalCategoryIndex _index;
    private readonly IReadOnlyList<ParsedCollectionRow> _rows;
    private readonly ILookup<string, int> _rowsByKey;
    private readonly ILookup<string, int> _rowsByName;
    private readonly (Node Node, string? Problem)?[] _matches;
    private readonly bool[] _matching;
    private readonly string[] _newTokens;

    public InternalCategoryMatcher(InternalCategoryIndex index, IReadOnlyList<ParsedCollectionRow> rows)
    {
        _index = index;
        _rows = rows;
        _rowsByKey = Lookup(r => r.Key);
        _rowsByName = Lookup(r => r.Name);
        _matches = new (Node, string?)?[rows.Count];
        _matching = new bool[rows.Count];

        // A new category goes by its bare name only where nothing else has that name.
        _newTokens = rows.Select((r, i) => _rowsByName[r.Name.Trim()].Count() == 1 && !index.FindName(r.Name.Trim()).Any()
            ? r.Name.Trim() : $"{r.Name.Trim()} (row {i + 1})").ToArray();
    }

    private ILookup<string, int> Lookup(Func<ParsedCollectionRow, string?> text) =>
        Enumerable.Range(0, _rows.Count).Where(i => !string.IsNullOrWhiteSpace(text(_rows[i])))
            .ToLookup(i => text(_rows[i])!.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every category the import can file a product under.</summary>
    public IReadOnlySet<string> Tokens() =>
        _index.Ids.Select(_index.Ref).Concat(Enumerable.Range(0, _rows.Count).Select(i => Token(Match(i).Node))).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The one text the rest of the import knows this category by.</summary>
    public string Token(Node node) => node.Id is { } id ? _index.Ref(id) : _newTokens[node.Row];

    public (Node Node, string? Problem) Match(int row)
    {
        if (_matches[row] is { } known)
        {
            return known;
        }

        if (_matching[row])
        {
            return (new(null, row), null); // two rows that name each other as parent: the loop is reported afterwards
        }

        _matching[row] = true;
        var match = Find(row);
        _matches[row] = match;
        return match;
    }

    private (Node, string?) Find(int row)
    {
        var r = _rows[row];
        if (!string.IsNullOrWhiteSpace(r.Key) && _index.FindKey(r.Key.Trim()) is { } byKey)
        {
            return (new(byKey, -1), null);
        }

        var fresh = new Node(null, row);
        if (string.IsNullOrWhiteSpace(r.Name))
        {
            return (fresh, null);
        }

        var named = _index.FindName(r.Name.Trim()).ToList();
        List<Guid> matches;
        if (HasParent(r))
        {
            // An unknown parent is reported by the caller; a new one has no stored children yet.
            matches = ParentOf(row).Node is { Id: { } parent } ? named.Where(id => _index.Parent(id) == parent).ToList() : [];
        }
        else
        {
            var top = named.Where(id => _index.Parent(id) is null).ToList();
            matches = top.Count > 0 ? top : named;
        }

        return matches.Count switch
        {
            0 => (fresh, null),
            1 => (new(matches[0], -1), null),
            _ => (fresh, Say($"'{r.Name}' is the name of more than one internal category. Fill in its Key (our export writes it).", $"«{r.Name}» اسم لأكثر من فئة داخلية. اكتب مفتاحها في عمود Key (موجود في ملف التصدير).")),
        };
    }

    private static bool HasParent(ParsedCollectionRow row) => !string.IsNullOrWhiteSpace(row.ParentKey) || !string.IsNullOrWhiteSpace(row.ParentName);

    public static bool ClearsParent(ParsedCollectionRow row) =>
        !HasParent(row) && CatalogImportText.Names(row.ClearFields, "Parent", "ParentName", "ParentCategoryKey");

    /// <summary>Where the row's category hangs after the import (a blank cell keeps the current parent).</summary>
    public (Node? Node, string? Problem) ParentAfter(int row)
    {
        if (HasParent(_rows[row]))
        {
            return ParentOf(row);
        }

        return ClearsParent(_rows[row]) || Match(row).Node.Id is not { } id || _index.Parent(id) is not { } parent ? (null, null) : (new Node(parent, -1), null);
    }

    private (Node? Node, string? Problem) ParentOf(int row)
    {
        var r = _rows[row];
        if (!string.IsNullOrWhiteSpace(r.ParentKey) && Resolve(r.ParentKey, row) is { Node: not null } byKey)
        {
            return byKey;
        }

        return Resolve(string.IsNullOrWhiteSpace(r.ParentName) ? r.ParentKey! : r.ParentName, row);
    }

    /// <summary>What a cell means: a key, a name, or a path of names. Null with a reason when it means nothing, or more than one thing.</summary>
    public (Node? Node, string? Problem) Resolve(string text, int exceptRow = -1)
    {
        text = text.Trim();
        if (_rowsByKey[text].Any())
        {
            return (Match(_rowsByKey[text].First()).Node, null);
        }

        if (_index.FindKey(text) is { } id)
        {
            return (new Node(id, -1), null);
        }

        var candidates = _rowsByName[text].Where(i => i != exceptRow).Select(i => Match(i).Node)
            .Concat(_index.FindName(text).Select(e => new Node(e, -1))).Distinct().ToList();
        if (candidates.Count == 0 && text.Contains('>'))
        {
            candidates = PathCandidates(text, exceptRow);
        }

        var fresh = candidates.Where(c => c.Id is null).ToList();
        return candidates.Count switch
        {
            0 => (null, Say($"Internal category '{text}' was not found.", $"الفئة الداخلية «{text}» غير موجودة.")),
            1 => (candidates[0], null),
            // A file that brings its own new "Codes" means that one, not a stored one that happens to share the name.
            _ when fresh.Count == 1 && candidates.Count == 1 + _index.FindName(text).Count() => (fresh[0], null),
            _ => (null, Say($"'{text}' is the name of more than one internal category. Use its Key or its full path (Parent > {text}).", $"«{text}» اسم لأكثر من فئة داخلية. استخدم مفتاحها أو المسار الكامل (Parent > {text}).")),
        };
    }

    private List<Node> PathCandidates(string text, int exceptRow)
    {
        var cut = text.LastIndexOf('>');
        var (above, name) = (text[..cut].Trim(), text[(cut + 1)..].Trim());
        var stored = _index.FindPath(text).Select(e => new Node(e, -1));
        if (above.Length == 0 || name.Length == 0 || Resolve(above, exceptRow).Node is not { } parent)
        {
            return stored.Distinct().ToList();
        }

        return _rowsByName[name].Where(i => i != exceptRow && ParentAfter(i).Node == parent).Select(i => Match(i).Node).Concat(stored).Distinct().ToList();
    }

    /// <summary>Whether following the parents up from here comes back to the same category.</summary>
    public bool IsInLoop(int row)
    {
        var rowOf = new Dictionary<Node, int>();
        for (var i = 0; i < _rows.Count; i++)
        {
            rowOf.TryAdd(Match(i).Node, i);
        }

        var seen = new HashSet<Node>();
        for (Node? current = Match(row).Node; current is { } at;)
        {
            if (!seen.Add(at))
            {
                return true;
            }

            current = rowOf.TryGetValue(at, out var own) ? ParentAfter(own).Node : at.Id is { } id && _index.Parent(id) is { } parent ? new Node(parent, -1) : null;
        }

        return false;
    }
}

/// <summary>The colours an internal category's chip can have: the ones the admin page offers (by name or key), or a hex colour.</summary>
public static partial class InternalCategoryColors
{
    private static readonly (string Key, string Label)[] Presets =
    [
        ("primary", "Primary"), ("success", "Green"), ("warning", "Amber"), ("danger", "Red"),
        ("info", "Blue"), ("price-green", "Mint"), ("price-blue", "Sky"), ("price-peach", "Peach"),
    ];

    public static IEnumerable<string> Labels => Presets.Select(p => p.Label);

    /// <summary>What a sheet shows for a stored colour.</summary>
    public static string? ToSheet(string? stored) => Presets.FirstOrDefault(p => p.Key == stored).Label ?? stored;

    /// <summary>What is stored for a sheet's text; null when it is not a colour we can show.</summary>
    public static string? FromSheet(string text)
    {
        text = text.Trim();
        return Presets.FirstOrDefault(p => p.Label.Equals(text, StringComparison.OrdinalIgnoreCase) || p.Key.Equals(text, StringComparison.OrdinalIgnoreCase)).Key
            ?? (Hex().IsMatch(text) ? text : null);
    }

    [GeneratedRegex("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex Hex();
}
