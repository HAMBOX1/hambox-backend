using FluentValidation;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Infrastructure.Persistence.Interceptors;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.Modules.Catalog.Infrastructure.Services;
using HAMBOX.Modules.Catalog.Application.Features.Categories.CreateCategory;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HAMBOX.Modules.Catalog.Infrastructure.Extensions;

/// <summary>
/// Extension methods for registering Catalog module infrastructure services.
/// </summary>
public static class CatalogInfrastructureExtensions
{
    /// <summary>The save pipeline of the catalog context, in order. History comes last so it records the final values.</summary>
    internal static Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] Interceptors(
        HAMBOX.Application.Abstractions.IDateTimeProvider clock,
        HAMBOX.Application.Abstractions.ICurrentUserService currentUser,
        CatalogOperationContext operation) =>
    [
        new SoftDeleteInterceptor(clock),
        new ProductAggregateChangeInterceptor(),
        new AuditInterceptor(clock, currentUser),
        new CatalogHistoryInterceptor(operation, currentUser, clock),
    ];

    /// <summary>
    /// Registers database context and FluentValidation validators for the Catalog module.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddCatalogInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // 1. Configure DbContext
        var connectionString = configuration.GetConnectionString("Database");
        services.AddDbContext<CatalogDbContext>((sp, options) =>
            options.UseSqlServer(connectionString,
                o => o.MigrationsHistoryTable("__EFMigrationsHistory", "catalog")
                    // Product list projections load several collections; one joined query would multiply rows.
                    .UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
            .AddInterceptors(Interceptors(
                sp.GetRequiredService<HAMBOX.Application.Abstractions.IDateTimeProvider>(),
                sp.GetRequiredService<HAMBOX.Application.Abstractions.ICurrentUserService>(),
                sp.GetRequiredService<CatalogOperationContext>())));
        services.AddScoped<CatalogOperationContext>();
        services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(CatalogOperationNameBehavior<,>));

        services.AddScoped<ICatalogDbContext>(sp => sp.GetRequiredService<CatalogDbContext>());
        services.AddScoped<IInventoryEngine, InventoryEngine>();
        services.AddScoped<ProductionDemoDataSeeder>();

        // Catalog import/export
        services.AddSingleton<ICatalogPackageSecretProtector, CatalogPackageSecretProtector>();
        services.AddScoped<ICatalogExchangeRates, CatalogExchangeRates>();
        services.AddSingleton<IPackageCryptoService, PackageCryptoService>();
        services.AddScoped<IHamboxPackageWriter, HamboxPackageWriter>();
        services.AddSingleton<HAMBOX.Modules.Catalog.Application.Abstractions.IFilterSheetCodec, FilterSheetCodec>();
        services.AddScoped<IHamboxPackageReader, HamboxPackageReader>();
        services.AddScoped<ICatalogImportParser, CatalogImportParser>();
        services.AddSingleton<IImportTemplateGenerator, CatalogImportTemplateGenerator>();
        services.AddScoped<ICatalogSuppliersTransactionService, CatalogSuppliersTransactionService>();
        services.AddScoped<IVariantSupplierLinkMover, VariantSupplierLinkMover>();
        services.AddScoped<IBackgroundJobHandler, ExportCatalogJobHandler>();
        services.AddScoped<IBackgroundJobHandler, ExecuteCatalogImportJobHandler>();
        services.AddScoped<IBackgroundJobHandler, RestoreCatalogJobHandler>();
        services.AddScoped<ICatalogRestorer, CatalogRestorer>();
        services.AddScoped<IBackgroundJobHandler, BulkEditJobHandler>();
        services.AddScoped<HAMBOX.Modules.Catalog.Application.Features.BulkEdit.ICatalogBulkEditor, HAMBOX.Modules.Catalog.Infrastructure.BulkEdit.CatalogBulkEditor>();
        services.AddScoped<ICatalogHistoryReader, CatalogHistoryReader>();
        services.AddScoped<HAMBOX.Modules.Catalog.Application.Features.Structure.ICatalogStructureEditor, HAMBOX.Modules.Catalog.Infrastructure.Structure.CatalogStructureEditor>();

        // 2. Register FluentValidation Validators
        services.AddValidatorsFromAssembly(typeof(CreateCategoryCommandValidator).Assembly);

        return services;
    }
}
