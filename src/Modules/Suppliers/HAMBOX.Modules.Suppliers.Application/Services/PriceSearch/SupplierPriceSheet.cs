using System.Globalization;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Suppliers.Application.Services.PriceSearch;

/// <summary>The sheet of product names that comes in, and the sheet of prices that goes out.</summary>
internal static class SupplierPriceSheet
{
    /// <summary>Each name is a live question to every supplier, so a sheet is kept to what they can answer in a few minutes.</summary>
    public const int MaxRows = 300;
    public const int MaxNameLength = 200;

    private static readonly HashSet<string> NameTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "product", "productname", "nameen", "producten", "title", "item", "itemname", "productnameen",
        "اسمالمنتج", "المنتج", "الاسم", "اسم", "اسمالمنتجبالانجليزي", "الصنف",
    };

    public static FilterSheet Template() => new(
        [Say("Product name", "اسم المنتج")],
        [["Steam 10 USD US"], ["PlayStation 50 USD US"], ["Google Play 25 USD US"]]);

    public static SupplierSheetNamesDto ReadNames(FilterSheet sheet)
    {
        var column = sheet.Header.ToList().FindIndex(h => NameTitles.Contains(string.Concat(h.Where(char.IsLetter))));
        var cells = sheet.Rows.Select((r, i) => (Row: i + 2, Name: column >= 0 && column < r.Count ? r[column] : string.Empty)).ToList();
        if (column < 0)
        {
            if (sheet.Header.Count(h => h.Length > 0) != 1)
            {
                throw new InvalidDataException(Say(
                    "The sheet has no \"Product name\" column. Download the template and put the names under it.",
                    "الشيت ليس فيه عمود باسم «اسم المنتج». نزّل النموذج واكتب الأسماء تحته."));
            }

            // A plain list with no title: its first line is a product like the others.
            column = sheet.Header.ToList().FindIndex(h => h.Length > 0);
            cells = [(1, sheet.Header[column]), .. sheet.Rows.Select((r, i) => (i + 2, r[column]))];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<SupplierSheetNameDto>();
        int empty = 0, repeated = 0;
        foreach (var (row, raw) in cells)
        {
            var name = raw.Trim();
            if (name.Length == 0)
            {
                empty++;
            }
            else if (name.Length > MaxNameLength)
            {
                throw new InvalidDataException(Say($"Row {row}: the name is longer than {MaxNameLength} letters.", $"الصف {row}: الاسم أطول من {MaxNameLength} حرف."));
            }
            else if (!seen.Add(name))
            {
                repeated++;
            }
            else
            {
                rows.Add(new SupplierSheetNameDto(row, name));
            }
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException(Say("There are no product names in the sheet.", "لا توجد أسماء منتجات في الشيت."));
        }

        if (rows.Count > MaxRows)
        {
            throw new InvalidDataException(Say(
                $"The sheet has {rows.Count} products and the limit is {MaxRows} at a time. Split it into smaller files.",
                $"الشيت فيه {rows.Count} منتج والحد الأقصى {MaxRows} في المرة. قسّمه إلى ملفات أصغر."));
        }

        return new SupplierSheetNamesDto(rows, repeated, empty);
    }

    public static FilterSheet Result(IReadOnlyList<SupplierSheetMatchDto> rows) => new(
        [
            Say("Product name", "اسم المنتج"), Say("Result", "النتيجة"), Say("Lowest price", "أقل سعر"), Say("Currency", "العملة"),
            Say("Price type", "نوع السعر"), Say("Supplier", "المورد"), Say("Availability", "التوفر"),
            Say("Name at the supplier", "الاسم عند المورد"), Say("Other offers", "عروض أخرى"), Say("Did not answer", "موردون لم يردوا"),
        ],
        rows.Select(r => (IReadOnlyList<string>)
        [
            r.Name,
            r.Status switch
            {
                "Found" => Say("Found", "موجود"),
                "Review" => Say("Needs review", "يحتاج مراجعة"),
                _ => Say("Not found", "غير موجود"),
            },
            r.Best is null ? string.Empty : Amount(r.Best),
            r.Best?.Price is null ? string.Empty : r.Best.Currency,
            r.Best is null ? string.Empty : Basis(r.Best),
            r.Best is null ? string.Empty : SupplierOf(r.Best),
            r.Best is null ? string.Empty : Availability(r.Best),
            r.Best?.Name ?? string.Empty,
            string.Join(" | ", r.Others.Select(o => $"{SupplierOf(o)}: {o.Name}, {Amount(o)} {o.Currency} ({Basis(o)}, {Availability(o)})")),
            string.Join(", ", r.NotAnswered),
        ]).ToList());

    private static string SupplierOf(SupplierOfferDto o) => o.SupplierEnabled ? o.SupplierName : $"{o.SupplierName} ({Say("off", "متعطّل")})";

    private static string Amount(SupplierOfferDto o) =>
        o.Price is null ? string.Empty : Number(o.Price.Value) + (o.MaxPrice is null ? string.Empty : "-" + Number(o.MaxPrice.Value));

    private static string Number(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Availability(SupplierOfferDto o) => o.Available ? Say("Available", "متوفر") : Say("Not available", "غير متوفر");

    private static string Basis(SupplierOfferDto o) => o.PriceBasis switch
    {
        "Cost" => Say("Our cost", "تكلفتنا"),
        "Listed" => Say("Listed price, not confirmed", "سعر معروض غير مؤكد"),
        _ => Say("Card value, not a price", "قيمة الكارت وليست سعرًا"),
    };
}
