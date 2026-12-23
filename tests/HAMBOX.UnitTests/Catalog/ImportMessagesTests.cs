using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using HAMBOX.Infrastructure.Localization;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.SharedKernel.Errors;
using Microsoft.Extensions.DependencyInjection;

namespace HAMBOX.UnitTests.Catalog;

/// <summary>Nothing an import can say is left in English only.</summary>
public sealed partial class ImportMessagesTests
{
    public static TheoryData<string, string> NamedErrors()
    {
        var sheets = typeof(CatalogErrors).Assembly.GetType("HAMBOX.Modules.Catalog.Application.Features.Filters.FilterSheetErrors")!;
        var data = new TheoryData<string, string>();
        foreach (var error in Errors(sheets).Concat(Errors(typeof(CatalogErrors)).Where(e =>
                     e.Code.StartsWith("ImportExport.", StringComparison.Ordinal) || e.Code.StartsWith("Catalog.Export", StringComparison.Ordinal) || e.Code == "Catalog.FilterListsNotPermitted")))
        {
            data.Add(error.Code, error.Description);
        }

        return data;

        static IEnumerable<Error> Errors(Type type) =>
            type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(Error)).Select(f => (Error)f.GetValue(null)!);
    }

    [Theory]
    [MemberData(nameof(NamedErrors))]
    public void ARefusedImport_IsExplainedInBothLanguages(string code, string english)
    {
        using var services = new ServiceCollection().AddLogging().AddHamboxLocalization().BuildServiceProvider();
        using var scope = services.CreateScope();
        var localizer = scope.ServiceProvider.GetRequiredService<ILocalizedErrorService>();
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en");
            Assert.Equal(english, localizer.Localize(new Error(code, "missing")));
            CultureInfo.CurrentUICulture = new CultureInfo("ar");
            Assert.Matches("[\u0600-\u06FF]", localizer.Localize(new Error(code, "missing")));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    /// <summary>A sentence handed to the admin has to go through Say(english, arabic). The files are read, so a new message can't slip by.</summary>
    [Fact]
    public void EveryRowMessage_HasItsArabicBesideIt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Modules", "Catalog")))
        {
            root = root.Parent;
        }

        var catalog = Path.Combine(root!.FullName, "src", "Modules", "Catalog");
        var files = new[]
            {
                "HAMBOX.Modules.Catalog.Application/Features/ImportExport", "HAMBOX.Modules.Catalog.Application/Features/Filters",
                "HAMBOX.Modules.Catalog.Infrastructure/Packaging", "HAMBOX.Modules.Catalog.Infrastructure/BackgroundJobs",
            }
            .SelectMany(f => Directory.GetFiles(Path.Combine(catalog, f), "*.cs", SearchOption.AllDirectories))
            .Where(f => f.Contains("Import", StringComparison.Ordinal) || f.Contains("Sheet", StringComparison.Ordinal) || f.Contains("Categor", StringComparison.Ordinal) || f.Contains("Limits", StringComparison.Ordinal) || f.Contains("Price", StringComparison.Ordinal))
            .ToList();
        Assert.True(files.Count > 15);

        var bare = files.SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line.Trim())))
            .Where(l => !l.Text.Contains("Say(", StringComparison.Ordinal) && BareMessage().IsMatch(Holes().Replace(l.Text, "{}"))).Select(l => $"{l.File}:{l.Line} {l.Text}").ToList();
        Assert.True(bare.Count == 0, string.Join('\n', bare));
    }

    /// <summary>A message given to an error or warning list, or a branch of one, as a plain English sentence.</summary>
    [GeneratedRegex("""(?:(?:[Ee]rrors?|[Ww]arnings|problems)\.Add\((?:new FilterImportIssue\([^"$]*)?|[Rr]efuse\(|\bNo\(|^[?:] )\$?"[^"]*[a-z]+ [a-z]+""")]
    private static partial Regex BareMessage();

    /// <summary>What an interpolated text fills in, which is code and not words.</summary>
    [GeneratedRegex("""\{[^{}]+\}""")]
    private static partial Regex Holes();
}
