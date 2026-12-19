using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Infrastructure.Services;

internal sealed class CheckoutConfigurationProvider(
    IHostEnvironment environment,
    IPaymentGatewayConfigurationProvider gatewaySettings,
    IDotPricePointResolver dotPricePointResolver,
    IDotFawryChargeAmountResolver dotFawryChargeAmountResolver,
    ILogger<CheckoutConfigurationProvider> logger) : ICheckoutConfigurationProvider
{
    public bool IsDevelopmentCheckoutEnabled => environment.IsDevelopment();

    // A gateway must both be enabled by an admin on the dashboard AND have the format-level
    // prerequisites a checkout attempt actually needs. Settings alone were never enough to know DOT
    // checkout will work — the real signal is whether something other than the default "not
    // configured" stub resolver is registered. See IDotPricePointResolver for the full rationale.
    // Gates the OTP redirect product shared by Orange Cash (opId 117) and Vodafone Cash (opId 114) —
    // see DotWalletOperator; Fawry is a separate product, gated by IsDotFawryCheckoutEnabled below.
    public bool IsDotCheckoutEnabled => CheckAsync(async () =>
    {
        if (!await gatewaySettings.IsEnabledAsync("dot"))
        {
            return false;
        }

        var settings = await gatewaySettings.GetDotSettingsAsync();
        return dotPricePointResolver is not NotConfiguredDotPricePointResolver
            && !string.IsNullOrWhiteSpace(settings.PartnerId)
            && !string.IsNullOrWhiteSpace(settings.ServiceId)
            && !string.IsNullOrWhiteSpace(settings.PublicRedirectUrl)
            && !string.IsNullOrWhiteSpace(settings.FrontendResultUrl);
    });

    // Same gate, for the separate DOT Fawry Direct Billing product (Fawry only — Orange Cash and
    // Vodafone Cash go through the OTP redirect product above instead, per DOT). The charge
    // currency (EGP) is resolved (DotFawryChargeAmountResolver) — this now just confirms real
    // partner credentials are configured, and still lets ops force-disable Fawry by registering
    // NotConfiguredDotFawryChargeAmountResolver in its place without touching anything else.
    public bool IsDotFawryCheckoutEnabled => CheckAsync(async () =>
    {
        if (!await gatewaySettings.IsEnabledAsync("dotfawry"))
        {
            return false;
        }

        var settings = await gatewaySettings.GetDotFawrySettingsAsync();
        return dotFawryChargeAmountResolver is not NotConfiguredDotFawryChargeAmountResolver
            && !string.IsNullOrWhiteSpace(settings.PartnerId)
            && !string.IsNullOrWhiteSpace(settings.ServiceId);
    });

    // No price-point-resolver analog needed (Cryptomus invoices directly in USD — see
    // CryptomusPaymentGateway), so admin-enabled + settings presence is the whole gate.
    public bool IsCryptomusCheckoutEnabled => CheckAsync(async () =>
    {
        if (!await gatewaySettings.IsEnabledAsync("cryptomus"))
        {
            return false;
        }

        var settings = await gatewaySettings.GetCryptomusSettingsAsync();
        return !string.IsNullOrWhiteSpace(settings.MerchantId)
            && !string.IsNullOrWhiteSpace(settings.ApiKey)
            && !string.IsNullOrWhiteSpace(settings.PublicWebhookUrl);
    });

    // Same shape as Cryptomus above — OxaPay also invoices directly in USD, so admin-enabled +
    // settings presence is the whole gate. A second, independent crypto gateway, not a replacement.
    public bool IsOxaPayCheckoutEnabled => CheckAsync(async () =>
    {
        if (!await gatewaySettings.IsEnabledAsync("oxapay"))
        {
            return false;
        }

        var settings = await gatewaySettings.GetOxaPaySettingsAsync();
        return !string.IsNullOrWhiteSpace(settings.MerchantApiKey)
            && !string.IsNullOrWhiteSpace(settings.PublicWebhookUrl);
    });

    // DOT OTP wallets are data (the dototp row's AdditionalConfigJson): an invalid config hides only
    // these wallets and is logged, never breaking checkout for the other gateways.
    public IReadOnlyList<DotOtpWalletOptionDto> DotOtpWallets => CheckAsync<IReadOnlyList<DotOtpWalletOptionDto>>(async () =>
    {
        if (!await gatewaySettings.IsEnabledAsync("dototp"))
        {
            return [];
        }

        var settings = await gatewaySettings.GetDotOtpSettingsAsync();
        if (!settings.HasCredentials)
        {
            return [];
        }

        var config = DotOtpConfigParser.Parse(settings.AdditionalConfigJson);
        if (config.IsFailure)
        {
            logger.LogError("DOT OTP wallets hidden: invalid wallet configuration ({Error}).", config.Error.Description);
            return [];
        }

        return config.Value.Wallets
            .Where(w => w.Enabled && (w.ServiceId ?? settings.ServiceId) is { Length: > 0 })
            .Select(w => new DotOtpWalletOptionDto(w.Key, w.NameEn, w.NameAr, w.Country, w.Currency, w.CurrencyPerUsd, w.MinAmount, w.MsisdnPrefix))
            .ToList();
    });

    // ICheckoutConfigurationProvider's members are synchronous properties (read by
    // GetCheckoutConfigurationQueryHandler and elsewhere as plain bools) but resolving admin-managed
    // settings now requires an (in-memory-cached, sub-millisecond in the common case) async DB read.
    // Blocking here is the least invasive way to keep that synchronous contract rather than changing
    // every caller across the module for what is, after the first cache fill, a cache hit.
    private static bool CheckAsync(Func<Task<bool>> check) => check().GetAwaiter().GetResult();

    private static T CheckAsync<T>(Func<Task<T>> check) => check().GetAwaiter().GetResult();
}
