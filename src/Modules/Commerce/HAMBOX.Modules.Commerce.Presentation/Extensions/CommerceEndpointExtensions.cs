using Asp.Versioning;
using HAMBOX.Modules.Commerce.Presentation.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Commerce.Presentation.Extensions;

/// <summary>
/// Extension methods for commerce endpoints.
/// </summary>
public static class CommerceEndpointExtensions
{
    /// <summary>
    /// Maps all commerce endpoints.
    /// </summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The endpoint route builder.</returns>
    public static IEndpointRouteBuilder MapCommerceEndpoints(this IEndpointRouteBuilder app)
    {
        var apiVersionSet = app.NewApiVersionSet()
            .HasApiVersion(new ApiVersion(1))
            .ReportApiVersions()
            .Build();

        app.MapCartEndpoints(apiVersionSet);
        app.MapDotPaymentEndpoints(apiVersionSet);
        app.MapDotFawryPaymentEndpoints(apiVersionSet);
        app.MapDotOtpPaymentEndpoints(apiVersionSet);
        app.MapCryptomusPaymentEndpoints(apiVersionSet);
        app.MapOxaPayPaymentEndpoints(apiVersionSet);
        app.MapPaymentGatewayAdminEndpoints(apiVersionSet);
        app.MapAccountEndpoints(apiVersionSet);
        app.MapCustomerAlertEndpoints(apiVersionSet);
        app.MapPromotionEndpoints(apiVersionSet);
        app.MapFloatingAdEndpoints(apiVersionSet);
        app.MapMembershipEndpoints(apiVersionSet);
        app.MapOrderManagementEndpoints(apiVersionSet);
        app.MapAdminReferralEndpoints(apiVersionSet);
        app.MapAdminStarsEndpoints(apiVersionSet);
        app.MapAdminLoyaltyEndpoints(apiVersionSet);
        app.MapAdminCustomerArchiveEndpoints(apiVersionSet);
        app.MapBusinessEndpoints(apiVersionSet);
        app.MapLoyaltyReportEndpoints(apiVersionSet);
        app.MapAdminReviewEndpoints(apiVersionSet);
        app.MapDashboardEndpoints(apiVersionSet);
        app.MapOperationsEndpoints(apiVersionSet);
        app.MapAnalyticsEndpoints(apiVersionSet);
        app.MapReportEndpoints(apiVersionSet);

        return app;
    }
}
