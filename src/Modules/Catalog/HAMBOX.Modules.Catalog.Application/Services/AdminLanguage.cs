using System.Globalization;

namespace HAMBOX.Modules.Catalog.Application.Services;

/// <summary>
/// What an import or an Excel check tells the admin, in the language they work in. Both texts stand next to each other where they
/// are used, so one can't be changed without seeing the other. Words the admin has to type in the sheet (column names, statuses,
/// operations) stay as they are in both.
/// </summary>
public static class AdminLanguage
{
    public static string Say(string english, string arabic) => IsArabic ? arabic : english;

    public static bool IsArabic => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";
}
