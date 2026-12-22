namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// How a sale's first and last moments are written in a sheet (UTC). A sale that covers whole days is written as days, both
/// included; one with times of day keeps them. The import compares with the same text, so an untouched date never moves a sale.
/// </summary>
public static class CatalogSaleWindow
{
    private static readonly TimeSpan LastSecond = new(23, 59, 59);

    public static (DateTime Value, bool HasTime) StartCell(DateTimeOffset start)
    {
        var value = Seconds(start);
        return (value, value.TimeOfDay != TimeSpan.Zero);
    }

    /// <summary>A sale that ends as a day begins (midnight) has the day before as its last day.</summary>
    public static (DateTime Value, bool HasTime) EndCell(DateTimeOffset end)
    {
        var value = Seconds(end);
        return value.TimeOfDay == LastSecond ? (value.Date, false)
            : value.TimeOfDay == TimeSpan.Zero ? (value.Date.AddDays(-1), false)
            : (value, true);
    }

    public static DateTimeOffset ReadStart(DateTimeOffset cell) => new(Seconds(cell), TimeSpan.Zero);

    /// <summary>A day means all of it: the sale runs to its last second.</summary>
    public static DateTimeOffset ReadEnd(DateTimeOffset cell)
    {
        var value = Seconds(cell);
        return new(value.TimeOfDay == TimeSpan.Zero ? value.Date + LastSecond : value, TimeSpan.Zero);
    }

    public static bool SameStart(DateTimeOffset? stored, DateTimeOffset cell) =>
        stored is { } s && ReadStart(new(StartCell(s).Value, TimeSpan.Zero)) == ReadStart(cell);

    public static bool SameEnd(DateTimeOffset? stored, DateTimeOffset cell) =>
        stored is { } s && ReadEnd(new(EndCell(s).Value, TimeSpan.Zero)) == ReadEnd(cell);

    private static DateTime Seconds(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, DateTimeKind.Utc);
    }
}
