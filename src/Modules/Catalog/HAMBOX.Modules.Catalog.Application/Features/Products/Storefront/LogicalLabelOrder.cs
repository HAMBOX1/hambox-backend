using System.Globalization;
using System.Text.RegularExpressions;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>
/// The order a person expects: 1 month before 3 months before 1 year, $5 before $10 before $1,000, 5 USD and 20 USD kept apart from
/// 10 EUR. Labels without a number read alphabetically.
/// </summary>
internal sealed partial class LogicalLabelOrder : IComparer<string>
{
    public static readonly LogicalLabelOrder Instance = new();

    private static readonly (string[] Units, decimal Days)[] Durations =
    [
        (["day", "يوم", "أيام"], 1m),
        (["week", "أسبوع", "أسابيع"], 7m),
        (["month", "شهر", "أشهر", "شهور"], 30m),
        (["year", "سنة", "سنوات", "عام"], 365m),
    ];

    public int Compare(string? x, string? y)
    {
        var (left, right) = (Read(x ?? ""), Read(y ?? ""));
        var text = string.Compare(left.Text, right.Text, StringComparison.OrdinalIgnoreCase);
        if (text != 0)
        {
            return text;
        }

        for (var i = 0; i < Math.Min(left.Numbers.Count, right.Numbers.Count); i++)
        {
            if (left.Numbers[i] != right.Numbers[i])
            {
                return left.Numbers[i].CompareTo(right.Numbers[i]);
            }
        }

        return left.Numbers.Count != right.Numbers.Count
            ? left.Numbers.Count.CompareTo(right.Numbers.Count)
            : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the label says without its numbers, and the numbers (a length of time in days).</summary>
    private static (string Text, List<decimal> Numbers) Read(string label)
    {
        var numbers = new List<decimal>();
        var text = Amount().Replace(label, match =>
        {
            var amount = decimal.Parse(match.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture);
            var unit = match.Groups[2].Value.ToLowerInvariant();
            var days = Durations.FirstOrDefault(d => d.Units.Any(u => unit == u || unit == u + "s")).Days;
            numbers.Add(days > 0 ? amount * days : amount);
            return days > 0 ? "" : " " + match.Groups[2].Value;
        });
        return (string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), numbers);
    }

    [GeneratedRegex(@"(\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?)[\s-]*(\p{L}*)")]
    private static partial Regex Amount();
}
