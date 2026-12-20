using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Domain.PaymentGateways;
using HAMBOX.Modules.Commerce.Infrastructure.Services;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

/// <summary>DOT (Dec 2026): the wallets use the same partner account as the existing DOT integration.</summary>
public sealed class DotOtpCredentialFallbackTests
{
    private static readonly DotFawrySettings Previous = new()
    {
        PartnerId = "old-partner", ServiceId = "old-service", Username = "old-user", Password = "old-pass",
    };

    private static PaymentGatewayConfigurationProvider Provider(DotOtpSettings? own = null, Action<HAMBOX.Modules.Commerce.Infrastructure.Persistence.CommerceDbContext>? seed = null)
    {
        var (db, _) = CommerceTestDbContextFactory.Create();
        seed?.Invoke(db);
        db.SaveChanges();
        return new PaymentGatewayConfigurationProvider(
            db, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new CryptomusSettings()), Options.Create(new DotSettings()), Options.Create(Previous),
            Options.Create(new OxaPaySettings()), Options.Create(own ?? new DotOtpSettings()));
    }

    [Fact]
    public async Task NoOwnCredentials_UsesThePreviousDotAccount()
    {
        var settings = await Provider().GetDotOtpSettingsAsync();

        Assert.Equal("old-partner", settings.PartnerId);
        Assert.Equal("old-service", settings.ServiceId);
        Assert.Equal("old-user", settings.Username);
        Assert.Equal("old-pass", settings.Password);
        Assert.True(settings.HasCredentials);
    }

    [Fact]
    public async Task OwnCredentials_Win()
    {
        var settings = await Provider(new DotOtpSettings { PartnerId = "p", ServiceId = "s", Username = "u", Password = "x" })
            .GetDotOtpSettingsAsync();

        Assert.Equal(("p", "s", "u", "x"), (settings.PartnerId, settings.ServiceId, settings.Username, settings.Password));
    }

    [Fact]
    public async Task AdminRowCredentials_WinOverEverything()
    {
        var provider = Provider(seed: db =>
        {
            var row = PaymentGatewayConfiguration.Create("dototp", "DOT OTP Wallets");
            row.UpdateGeneral("DOT OTP Wallets", false, null, null, "row-partner", null, null, null, null);
            row.UpdateCredentials("row-user", "row-pass", "row-service", null);
            db.PaymentGatewayConfigurations.Add(row);
        });

        var settings = await provider.GetDotOtpSettingsAsync();

        Assert.Equal(("row-partner", "row-service", "row-user", "row-pass"), (settings.PartnerId, settings.ServiceId, settings.Username, settings.Password));
    }
}
