using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Threading;
using System.Threading.Tasks;

namespace HAMBOX.Modules.Catalog.Application.Features.Categories.DeleteCategory;

internal sealed class DeleteCategoryCommandHandler : IRequestHandler<DeleteCategoryCommand, Result>
{
    private readonly ICatalogDbContext _dbContext;

    public DeleteCategoryCommandHandler(ICatalogDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<Result> Handle(DeleteCategoryCommand request, CancellationToken cancellationToken)
    {
        var category = await _dbContext.Categories.FirstOrDefaultAsync(c => c.Id == request.Id, cancellationToken);
        if (category is null)
        {
            return Result.Failure(CatalogErrors.CategoryNotFound);
        }

        var hasProducts = await _dbContext.Products.AnyAsync(p => p.CategoryId == request.Id, cancellationToken)
            || await _dbContext.ProductCategories.AnyAsync(pc => pc.CategoryId == request.Id, cancellationToken)
            || await _dbContext.ProductVariants.AnyAsync(v => v.CategoryId == request.Id, cancellationToken)
            || await _dbContext.VariantCategories.AnyAsync(vc => vc.CategoryId == request.Id, cancellationToken);
        if (hasProducts)
        {
            return Result.Failure(new Error("Categories.HasProducts", "Cannot delete category with products"));
        }

        var hasChildren = await _dbContext.Categories.AnyAsync(c => c.ParentId == request.Id, cancellationToken);
        if (hasChildren)
        {
            return Result.Failure(CatalogErrors.CategoryHasChildren);
        }

        _dbContext.Categories.Remove(category);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
