using HAMBOX.Application.Communication;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Referrals;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Application.Services.DotOtp;

/// <summary>
/// Confirms a DOT OTP payment (check PIN), resends PINs and reports status. The single place a
/// <c>DotOtp</c> attempt is resolved; payment is confirmed only on check resultCode "0".
/// </summary>
public sealed class DotOtpPaymentService(
    ICommerceDbContext commerceDbContext,
    ICatalogDbContext catalogDbContext,
    ICommerceTransactionService transactionService,
    IDotOtpPaymentGateway gateway,
    IPaymentGatewayConfigurationProvider gatewaySettings,
    PromotionRedemptionService promotionRedemptionService,
    ReferralLifecycleService referralLifecycle,
    ICommunicationService communicationService,
    IOperationalJobQueue jobQueue,
    ILogger<DotOtpPaymentService> logger,
    TimeProvider? timeProvider = null,
    OrderStockHoldService? stockHold = null)
{
}
