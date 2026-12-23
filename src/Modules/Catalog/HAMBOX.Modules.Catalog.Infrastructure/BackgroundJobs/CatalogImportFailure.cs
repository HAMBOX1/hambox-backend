using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>Stops an import before anything is saved, with a message meant for the admin. Not a fault: the job is not retried.</summary>
internal sealed class CatalogImportBlockedException(string message) : Exception(message);

/// <summary>Turns what the database refused into something an admin can act on. The exception itself stays in the server log.</summary>
internal static partial class CatalogImportFailure
{
    private static string NothingSaved => Say("Nothing was imported.", "لم يتم استيراد أي شيء.");

    public static string Describe(Exception exception)
    {
        if (exception is DbUpdateConcurrencyException)
        {
            return Say($"Someone changed one of these records while the import was running. {NothingSaved} Check the file again and retry.", $"عدّل شخص آخر أحد هذه السجلات أثناء الاستيراد. {NothingSaved} افحص الملف مرة أخرى وأعد المحاولة.");
        }

        if (exception is not DbUpdateException update)
        {
            return exception.Message;
        }

        var records = update.Entries.Select(e => e.Metadata.ClrType.Name).Distinct().ToList();
        var where = records.Count > 0 ? $" ({string.Join(", ", records)})" : string.Empty;
        return update.InnerException is SqlException sql
            ? sql.Number switch
            {
                2601 or 2627 => Say($"The database already has a record with the same unique value{DuplicateValue(sql.Message)}{where}. {NothingSaved}", $"يوجد سجل بنفس القيمة التي لا تتكرر{DuplicateValue(sql.Message)}{where}. {NothingSaved}"),
                2628 or 8152 => Say($"A text in the file is too long for its field{TruncatedColumn(sql.Message)}{where}. {NothingSaved}", $"يوجد نص في الملف أطول من المسموح في حقله{TruncatedColumn(sql.Message)}{where}. {NothingSaved}"),
                8115 or 220 => Say($"A number in the file is too large for its field{where}. {NothingSaved}", $"يوجد رقم في الملف أكبر من المسموح في حقله{where}. {NothingSaved}"),
                547 => Say($"A row refers to a record that does not exist or is still in use{where}. {NothingSaved}", $"يشير أحد الصفوف إلى سجل غير موجود أو ما زال مستخدمًا{where}. {NothingSaved}"),
                _ => Say($"The database refused the change{where}, error {sql.Number}. {NothingSaved}", $"رفضت قاعدة البيانات التغيير{where}، خطأ رقم {sql.Number}. {NothingSaved}"),
            }
            : Say($"The database refused the change{where}. {NothingSaved}", $"رفضت قاعدة البيانات التغيير{where}. {NothingSaved}");
    }

    private static string DuplicateValue(string message) =>
        KeyValue().Match(message) is { Success: true } match ? $" '{match.Groups[1].Value}'" : string.Empty;

    private static string TruncatedColumn(string message) =>
        ColumnName().Match(message) is { Success: true } match ? $" {match.Groups[1].Value}" : string.Empty;

    [GeneratedRegex(@"duplicate key value is \((.*)\)")]
    private static partial Regex KeyValue();

    [GeneratedRegex("column '([^']+)'")]
    private static partial Regex ColumnName();
}
