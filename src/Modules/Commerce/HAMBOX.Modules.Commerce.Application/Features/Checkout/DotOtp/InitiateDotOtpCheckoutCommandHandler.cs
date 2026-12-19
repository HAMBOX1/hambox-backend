using System.Security.Cryptography;
using System.Text.Json;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Membership;
using HAMBOX.Application.PlatformSettings;
using HAMBOX.Application.Security;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Application.Points;
using HAMBOX.Modules.Commerce.Application.Services;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.Modules.Legal.Application.Abstractions;
using HAMBOX.Modules.Legal.Application.Services;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;

/// <summary>
/// Same validation/pricing/order-creation path as <c>InitiateDotFawryCheckoutCommandHandler</c> (kept as
/// a sibling, not shared, so the Egyptian gateways are untouched). Differs only in: wallet/country/MSISDN/
/// minimum-amount checks happen before any order exists, the amount is converted with the wallet's own
/// rate, and the DOT call sends a PIN rather than charging.
/// </summary>
internal sealed class InitiateDotOtpCheckoutCommandHandler(
    ICommerceDbContext commerceDbContext,
    ICatalogDbContext catalogDbContext,
    ILegalDbContext legalDbContext,
    ICurrentUserService currentUserService,
    IInventoryEngine inventoryEngine,
    CartResponseBuilder cartResponseBuilder,
    CartLineValidator cartLineValidator,
    IMembershipAccessProvider membershipAccess,
    IDotOtpPaymentGateway dotOtpGateway,
    IPaymentGatewayConfigurationProvider gatewaySettings,
    IPlatformSettingsProvider platformSettings,
    IPhoneBlocklist phoneBlocklist,
    ILogger<InitiateDotOtpCheckoutCommandHandler> logger,
    TimeProvider? timeProvider = null,
    OrderStockHoldService? stockHold = null,
    PurchaseControlService? purchaseControl = null,
    StarsCheckoutService? starsCheckout = null)
    : IRequestHandler<InitiateDotOtpCheckoutCommand, Result<DotOtpPaymentStatusDto>>
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<Result<DotOtpPaymentStatusDto>> Handle(InitiateDotOtpCheckoutCommand request, CancellationToken cancellationToken)
    {
        if (!currentUserService.IsAuthenticated || currentUserService.UserId is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.AuthenticationRequired);
        }

        // Checked here too, not only in the checkout configuration: an open checkout page must not outlive the switch.
        if (!await gatewaySettings.IsEnabledAsync(DotOtpLimits.GatewayKey, cancellationToken))
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpWalletUnavailable);
        }

        var settings = await gatewaySettings.GetDotOtpSettingsAsync(cancellationToken);
        var configResult = DotOtpConfigParser.Parse(settings.AdditionalConfigJson);
        if (!settings.HasCredentials || configResult.IsFailure)
        {
            logger.LogError(
                "DOT OTP checkout attempted but the gateway is misconfigured: {Problem}",
                configResult.IsFailure ? configResult.Error.Description : "missing PartnerId/credentials");
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpGatewayMisconfigured);
        }

        var config = configResult.Value;
        var wallet = config.FindEnabled(request.Wallet);
        if (wallet is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpWalletUnavailable);
        }

        if (!string.Equals(wallet.Country, request.Country?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpWalletNotAvailableInCountry);
        }

        var serviceId = wallet.ServiceId ?? settings.ServiceId;
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            logger.LogError("DOT OTP wallet {WalletKey} has no ServiceId (neither its own nor the gateway default).", wallet.Key);
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpGatewayMisconfigured);
        }

        if (!DotOtpMsisdn.TryNormalize(request.PhoneNumber, wallet.MsisdnPrefix, out var msisdn))
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpInvalidMsisdn);
        }

        if (await phoneBlocklist.IsPhoneBlockedAsync(msisdn, cancellationToken)
            || await phoneBlocklist.IsPhoneBlockedAsync(request.PhoneNumber, cancellationToken))
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.PhoneNumberNotAllowed);
        }

        var hourAgo = clock.GetUtcNow().AddHours(-1);
        var recentPayments = await commerceDbContext.Orders.CountAsync(
            o => o.UserId == currentUserService.UserId && o.PaymentMethod == DotOtpLimits.OrderPaymentMethod && o.CreatedOnUtc >= hourAgo,
            cancellationToken);
        if (recentPayments >= DotOtpLimits.MaxPaymentsPerHour)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpTooManyAttempts);
        }

        var cart = await commerceDbContext.ShoppingCarts
            .Include(c => c.Items)
            .FirstOrDefaultAsync(c => c.UserId == currentUserService.UserId, cancellationToken);
        if (cart is null || cart.Items.Count == 0)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.CartEmpty);
        }

        var access = await membershipAccess.GetAccessInfoAsync(currentUserService.UserId, cancellationToken);
        if (access.MaxPurchasesPerMonth is int monthlyLimit)
        {
            var utcNow = clock.GetUtcNow();
            var startOfMonthUtc = new DateTimeOffset(utcNow.Year, utcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
            var purchasesThisMonth = await commerceDbContext.Orders.CountAsync(
                o => o.UserId == currentUserService.UserId && o.Status == OrderStatus.Completed && o.CreatedOnUtc >= startOfMonthUtc,
                cancellationToken);
            if (purchasesThisMonth >= monthlyLimit)
            {
                return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.MembershipPurchaseLimitExceeded(monthlyLimit));
            }
        }

        var productIds = cart.Items.Select(i => i.ProductId).ToList();
        var products = await catalogDbContext.Products
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        var variantIds = cart.Items.Where(i => i.ProductVariantId.HasValue).Select(i => i.ProductVariantId!.Value).Distinct().ToList();
        var variants = variantIds.Count > 0
            ? await catalogDbContext.ProductVariants.Where(v => variantIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, cancellationToken)
            : new Dictionary<Guid, HAMBOX.Modules.Catalog.Domain.Inventory.ProductVariant>();
        var variantStock = variantIds.Count > 0
            ? await inventoryEngine.GetVariantStockBulkAsync(variantIds, cancellationToken)
            : new Dictionary<Guid, VariantStockSnapshot>();
        var productAccess = await membershipAccess.GetProductsAccessAsync(currentUserService.UserId, productIds, cancellationToken);

        var lineValidation = await cartLineValidator.ValidateAsync(
            cart, products, variants, variantStock, productAccess, access, cancellationToken);
        if (lineValidation.IsFailure)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(lineValidation.Error);
        }

        if (purchaseControl is not null)
        {
            var limits = await purchaseControl.CheckLimitsAsync(currentUserService.UserId, cart.Items, products, cancellationToken);
            if (limits.IsFailure)
            {
                return Result.Failure<DotOtpPaymentStatusDto>(limits.Error);
            }
        }

        CartLineValidator.ApplyResolvedPricing(cart, lineValidation.Value);
        var resolvedPricingByLine = lineValidation.Value.Lines.ToDictionary(l => (l.ProductId, l.ProductVariantId));

        var (subtotal, discountAmount, taxAmount, totalAmount, evaluation) =
            await cartResponseBuilder.BuildOrderAmountsAsync(cart, request.Country!, cancellationToken, DotOtpLimits.GatewayKey);
        if (evaluation.ValidationErrors.Count > 0)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.InvalidCoupon(string.Join(' ', evaluation.ValidationErrors)));
        }

        var chargeAmount = DotOtpAmount.ToChargeAmount(totalAmount, wallet);
        if (wallet.MinAmount is decimal minimum && chargeAmount < minimum)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpBelowMinimumAmount(minimum, wallet.Currency));
        }

        var commerceSettings = await platformSettings.GetAsync<CommerceSettingsPayload>(PlatformSettingsCategoryKeys.Commerce, cancellationToken);
        var orderItems = cart.Items
            .Select(item =>
            {
                var variantId = item.ProductVariantId;
                string? sku = variantId is not null && variants.TryGetValue(variantId.Value, out var variant) ? variant.Sku : null;
                var resolved = resolvedPricingByLine[(item.ProductId, variantId)];
                return (
                    item.ProductId,
                    products[item.ProductId].NameEn,
                    item.Quantity,
                    item.UnitPrice,
                    variantId,
                    sku,
                    resolved.SelectedSupplierId,
                    resolved.SelectedSupplierProductMappingId,
                    resolved.SupplierBuyingPriceAtOrderTime,
                    resolved.MarginPercentAppliedAtOrderTime);
            })
            .ToList();

        var order = Order.Create(
            currentUserService.UserId!,
            OrderNumberGenerator.Generate(commerceSettings.InvoicePrefix),
            request.Email,
            request.Country!,
            DotOtpLimits.OrderPaymentMethod,
            subtotal,
            discountAmount,
            taxAmount,
            totalAmount,
            orderItems);

        if (starsCheckout is not null)
        {
            await starsCheckout.ReserveAsync(order, evaluation, cancellationToken);
        }

        if (purchaseControl is not null)
        {
            await purchaseControl.ApplyAsync(order, products, cancellationToken);
        }

        var reservationMinutes = commerceSettings.ReservationTimeoutMinutes > 0 ? commerceSettings.ReservationTimeoutMinutes : 30;
        var expiresOnUtc = clock.GetUtcNow().AddMinutes(reservationMinutes);
        var pendingPromotionsJson = evaluation.AppliedPromotions.Count > 0 ? JsonSerializer.Serialize(evaluation.AppliedPromotions) : null;

        var attempt = PaymentAttempt.CreatePendingDotOtp(
            order.Id,
            RandomNumberGenerator.GetHexString(40, lowercase: true), // replaced by the first send's own partnerTransId
            wallet.OpId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            serviceId,
            chargeAmount,
            wallet.Currency,
            MsisdnMasker.Mask(msisdn) ?? "****",
            expiresOnUtc,
            pendingPromotionsJson);

        commerceDbContext.Orders.Add(order);
        commerceDbContext.PaymentAttempts.Add(attempt);

        // Persist before calling DOT so every partnerTransId DOT sees has a HAMBOX record. The cart is
        // only cleared once the PIN check confirms payment.
        await commerceDbContext.SaveChangesAsync(cancellationToken);

        if (stockHold is not null)
        {
            await stockHold.HoldAsync(order, expiresOnUtc, cancellationToken);
        }

        await LegalAcceptanceRecorder.RecordAsync(
            legalDbContext,
            currentUserService.UserId!,
            request.IpAddress,
            request.UserAgent,
            request.Language,
            order.Id,
            cancellationToken);
        await legalDbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "DOT OTP checkout initiated: order {OrderId}, wallet {WalletKey} (opId {OpId}), {Amount} {Currency}.",
            order.Id, wallet.Key, wallet.OpId, chargeAmount, wallet.Currency);

        var sent = await DotOtpPinSender.SendAsync(
            commerceDbContext, dotOtpGateway, attempt, order, wallet, config, msisdn, request.Language,
            clock.GetUtcNow(), stockHold, logger, cancellationToken);

        return sent.IsSuccess
            ? Result.Success(DotOtpStatus.ToDto(attempt, config))
            : Result.Failure<DotOtpPaymentStatusDto>(sent.Error);
    }
}
