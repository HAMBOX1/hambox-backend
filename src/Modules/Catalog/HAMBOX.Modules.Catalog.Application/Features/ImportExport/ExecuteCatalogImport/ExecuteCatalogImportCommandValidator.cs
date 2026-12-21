using FluentValidation;
using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport.ExecuteCatalogImport;

public sealed class ExecuteCatalogImportCommandValidator : AbstractValidator<ExecuteCatalogImportCommand>
{
    public ExecuteCatalogImportCommandValidator()
    {
        RuleFor(x => x.UploadId).NotEmpty();
        RuleFor(x => x.Options).NotNull();
        RuleFor(x => x.Strategy).IsInEnum();
        // "Fill in blanks without overwriting" was never true of more than the descriptions; Update keeps whatever a blank cell names.
        RuleFor(x => x.Strategy).NotEqual(CatalogDuplicateStrategy.Merge).WithMessage("Merge is not supported. Use Update: a blank cell keeps the current value.");
        RuleFor(x => x.Mode).IsInEnum();
    }
}
