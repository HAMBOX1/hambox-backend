using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Infrastructure.Services;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpCheckoutConfigurationTests
{
    private readonly FakePaymentGatewayConfigurationProvider gateways = new()
    {
        DotOtp = new DotOtpSettings
        {
            PartnerId = "p", Username = "u", Password = "pw", ServiceId = "s",
            AdditionalConfigJson = DotOtpConfigDefaults.JordanSeedJson,
        },
    };

    private CheckoutConfigurationProvider Create() => new(
        new FakeHostEnvironment(),
        gateways,
        new NotConfiguredDotPricePointResolver(),
        new NotConfiguredDotFawryChargeAmountResolver(),
        NullLogger<CheckoutConfigurationProvider>.Instance);

    [Fact]
    public void Wallets_ReturnsEnabledWalletsWhenConfigured()
    {
        var wallets = Create().DotOtpWallets;

        Assert.Equal(new[] { "zaincash-jo", "orangemoney-jo", "uwallet-jo" }, wallets.Select(w => w.Key));
        var orange = wallets.Single(w => w.Key == "orangemoney-jo");
        Assert.Equal("JO", orange.Country);
        Assert.Equal("JOD", orange.Currency);
        Assert.Equal(0.709m, orange.CurrencyPerUsd);
        Assert.Equal(1.0m, orange.MinAmount);
        Assert.Equal("أورنج موني", orange.NameAr);
    }

    [Fact]
    public void Wallets_EmptyWhenGatewayDisabled()
    {
        gateways.DisabledGateways.Add("dototp");

        Assert.Empty(Create().DotOtpWallets);
    }

    [Fact]
    public void Wallets_EmptyWhenCredentialsMissing()
    {
        gateways.DotOtp = new DotOtpSettings { AdditionalConfigJson = DotOtpConfigDefaults.JordanSeedJson };

        Assert.Empty(Create().DotOtpWallets);
    }

    [Fact]
    public void Wallets_EmptyWhenConfigInvalid()
    {
        gateways.DotOtp = new DotOtpSettings { PartnerId = "p", Username = "u", Password = "pw", AdditionalConfigJson = "{ broken" };

        Assert.Empty(Create().DotOtpWallets);
    }

    [Fact]
    public void Wallets_SkipsDisabledWallets()
    {
        gateways.DotOtp = new DotOtpSettings
        {
            PartnerId = "p", Username = "u", Password = "pw", ServiceId = "s",
            AdditionalConfigJson = """
                { "otpMessage": "Code ##", "wallets": [
                  { "key": "a", "nameEn": "A", "opId": 1, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "otpValiditySeconds": 60, "msisdnPrefix": "962", "enabled": false },
                  { "key": "b", "nameEn": "B", "opId": 2, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "otpValiditySeconds": 60, "msisdnPrefix": "962" } ] }
                """,
        };

        Assert.Equal("b", Assert.Single(Create().DotOtpWallets).Key);
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "HAMBOX.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
