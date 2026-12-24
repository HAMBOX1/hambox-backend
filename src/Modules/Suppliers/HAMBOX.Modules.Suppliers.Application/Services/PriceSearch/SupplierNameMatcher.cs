using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HAMBOX.Modules.Suppliers.Application.Abstractions;

namespace HAMBOX.Modules.Suppliers.Application.Services.PriceSearch;

public enum SupplierMatch
{
    /// <summary>A different product: another amount, currency, country or name.</summary>
    None = 0,

    /// <summary>Could be it, but one side says something the other does not. A person decides.</summary>
    Review = 1,

    /// <summary>Same words, same amounts, same currency, same country.</summary>
    Exact = 2,
}

/// <summary>
/// Whether a supplier's product is the one asked for. Strict on purpose: the lowest price of a product that only looks alike
/// (10 for 100, UK for US, "Ultimate" for the plain one) is worse than no answer.
/// </summary>
internal static partial class SupplierNameMatcher
{
    private static readonly HashSet<string> Filler =
    [
        "gift", "card", "cards", "giftcard", "egift", "e", "code", "codes", "digital", "key", "keys", "voucher", "vouchers", "wallet",
        "prepaid", "online", "official", "the", "of", "for", "and", "a", "an", "by", "via", "with",
        "بطاقة", "بطاقه", "كارت", "كود", "هدية", "هديه", "رقمي", "رقمية",
    ];

    private static readonly HashSet<string> Currencies =
        ["usd", "eur", "gbp", "try", "inr", "aed", "sar", "egp", "kwd", "qar", "bhd", "omr", "jod", "cad", "aud", "brl", "mxn", "jpy", "cny", "pln", "ars", "chf", "sek", "nok", "dkk", "zar", "ngn", "php", "idr", "myr", "sgd", "hkd", "krw", "thb", "vnd", "clp", "cop"];

    /// <summary>Every way a country is written, to one name. "Everywhere" is the same as saying nothing.</summary>
    private static readonly Dictionary<string, string> Regions = new()
    {
        ["global"] = "", ["worldwide"] = "", ["ww"] = "", ["international"] = "",
        ["us"] = "us", ["usa"] = "us", ["uk"] = "uk", ["gb"] = "uk", ["eu"] = "eu", ["europe"] = "eu", ["european"] = "eu",
        ["uae"] = "uae", ["emirates"] = "uae", ["ksa"] = "ksa", ["saudi"] = "ksa", ["tr"] = "tr", ["turkey"] = "tr", ["turkiye"] = "tr",
        ["india"] = "in", ["germany"] = "de", ["france"] = "fr", ["italy"] = "it", ["spain"] = "es", ["canada"] = "ca", ["australia"] = "au",
        ["brazil"] = "br", ["mexico"] = "mx", ["japan"] = "jp", ["kuwait"] = "kw", ["qatar"] = "qa", ["bahrain"] = "bh", ["oman"] = "om",
        ["egypt"] = "eg", ["jordan"] = "jo", ["lebanon"] = "lb", ["poland"] = "pl", ["argentina"] = "ar", ["netherlands"] = "nl",
        ["belgium"] = "be", ["austria"] = "at", ["sweden"] = "se", ["norway"] = "no", ["switzerland"] = "ch", ["singapore"] = "sg", ["malaysia"] = "my",
    };

    private sealed record Parts(List<string> Words, HashSet<decimal> Numbers, HashSet<string> Currency, HashSet<string> Region);

    public static SupplierMatch Compare(string asked, SupplierCatalogItem item)
    {
        var want = Split(asked);
        var have = Split(item.Name);
        if (want.Words.Count == 0 && want.Numbers.Count == 0)
        {
            return SupplierMatch.None;
        }

        var brandWords = Split(item.BrandName ?? string.Empty).Words;
        var known = have.Words.Concat(brandWords).ToHashSet();
        var shared = want.Words.Count(known.Contains);
        if (want.Words.Count > 0 && shared * 2 < want.Words.Count)
        {
            return SupplierMatch.None;
        }

        if (Contradict(want.Currency, have.Currency) || Contradict(want.Region, have.Region) || Contradict(want.Numbers, have.Numbers))
        {
            return SupplierMatch.None;
        }

        if (have.Numbers.Count == 0 && want.Numbers.Count > 0 && item.PriceBasis == SupplierPriceBasis.FaceValue
            && item is { MinFaceValue: { } min, MaxFaceValue: { } max } && !want.Numbers.Any(n => n >= min && n <= max))
        {
            return SupplierMatch.None;
        }

        var same = shared == want.Words.Count
                   && have.Words.All(want.Words.Contains)
                   && want.Numbers.SetEquals(have.Numbers)
                   && want.Currency.SetEquals(have.Currency)
                   && want.Region.SetEquals(have.Region);
        return same ? SupplierMatch.Exact : SupplierMatch.Review;
    }

    /// <summary>Every word and number asked for appears in the product, whatever else its name says.</summary>
    public static bool ContainsAll(string asked, SupplierCatalogItem item)
    {
        var want = Split(asked);
        var have = Split($"{item.Name} {item.BrandName}");
        return want.Words.All(w => have.Words.Any(h => h.StartsWith(w, StringComparison.Ordinal)))
               && want.Numbers.IsSubsetOf(have.Numbers) && want.Currency.IsSubsetOf(have.Currency) && want.Region.IsSubsetOf(have.Region);
    }

    /// <summary>
    /// What to type in a supplier's own search, best first. The brand words come first: suppliers look for the text as it is
    /// written, so "Steam 10 USD" finds nothing in "Steam Gift Card 10 USD", and every row about one brand can share an answer.
    /// </summary>
    public static IReadOnlyList<string> SearchTerms(string asked)
    {
        var words = Split(asked).Words;
        var terms = new List<string>();
        if (words.Count > 0)
        {
            terms.Add(string.Join(' ', words));
        }

        terms.Add(asked.Trim());
        if (words.Count > 1)
        {
            terms.Add(words[0]);
        }

        return terms.Where(t => t.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool Contradict<T>(HashSet<T> a, HashSet<T> b) => a.Count > 0 && b.Count > 0 && !a.Overlaps(b);

    private static Parts Split(string text)
    {
        var clean = new StringBuilder(text.Length + 8);
        foreach (var c in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        {
            _ = c switch
            {
                '$' => clean.Append(" usd "),
                '€' => clean.Append(" eur "),
                '£' => clean.Append(" gbp "),
                _ when char.IsDigit(c) => clean.Append((char)('0' + CharUnicodeInfo.GetDecimalDigitValue(c))),
                _ => clean.Append(c),
            };
        }

        var joined = clean.ToString()
            .Replace("united states of america", "us").Replace("united states", "us").Replace("united kingdom", "uk")
            .Replace("united arab emirates", "uae").Replace("saudi arabia", "ksa");

        var parts = new Parts([], [], [], []);
        var filler = new List<string>();
        foreach (Match match in Tokens().Matches(joined))
        {
            var token = match.Value;
            if (char.IsDigit(token[0]))
            {
                var number = ThousandsOnly().IsMatch(token) ? token.Replace(",", "") : token.Replace(',', '.');
                if (decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                {
                    parts.Numbers.Add(value);
                }
            }
            else if (Currencies.Contains(token))
            {
                parts.Currency.Add(token);
            }
            else if (Regions.TryGetValue(token, out var region))
            {
                if (region.Length > 0)
                {
                    parts.Region.Add(region);
                }
            }
            else if (Filler.Contains(token))
            {
                filler.Add(token);
            }
            else if (!parts.Words.Contains(token))
            {
                parts.Words.Add(token);
            }
        }

        // A name made only of such words ("Gift Card") is still a name.
        return parts.Words.Count == 0 ? parts with { Words = filler } : parts;
    }

    [GeneratedRegex(@"\d+(?:[.,]\d+)*|\p{L}+")]
    private static partial Regex Tokens();

    [GeneratedRegex(@"^\d{1,3}(,\d{3})+(\.\d+)?$")]
    private static partial Regex ThousandsOnly();
}
